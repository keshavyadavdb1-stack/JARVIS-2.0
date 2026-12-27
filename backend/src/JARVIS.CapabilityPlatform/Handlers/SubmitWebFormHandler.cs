using System.Net.Http;
using JARVIS.CapabilityPlatform.Browser;
using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-BROW-004 — SubmitWebForm. Critical, always confirmed.
/// Submits the filled form in the paired browser. Without one, POSTs the staged fields itself,
/// but only for a form that needs nothing else. Same-origin only. No pixel click (ADR-030).
/// </summary>
public sealed class SubmitWebFormHandler : CapabilityHandlerBase<SubmitWebFormArgs>
{
    // Redirects can replay a POST (307/308) or turn a rejection into a successful GET.
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly SemaphoreSlim Submission = new(1, 1);
    private readonly BrowserSessionStore _session;
    private readonly HttpClient _http;
    private readonly IBrowserFormBridge? _bridge;

    public SubmitWebFormHandler(BrowserSessionStore session, ILogger<SubmitWebFormHandler> logger,
        IBrowserFormBridge? bridge = null)
        : this(session, logger, Http, bridge) { }

    internal SubmitWebFormHandler(BrowserSessionStore session, ILogger<SubmitWebFormHandler> logger, HttpClient http,
        IBrowserFormBridge? bridge = null)
        : base(logger)
    {
        _session = session;
        _http = http;
        _bridge = bridge;
    }

    protected override async Task<CapabilityResult> ExecuteAsync(SubmitWebFormArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var page = _session.Current;
        if (page is null)
            return CapabilityResult.Failure(CapabilityFailureCause.SessionExpired, "No active browser session.");

        // The form itself says where it goes; a requested address can only confirm that.
        Uri? requested = null;
        if (!string.IsNullOrWhiteSpace(args.ActionUrl) && !Uri.TryCreate(args.ActionUrl, UriKind.Absolute, out requested))
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue, "Invalid action URL.");
        if (requested == page.Url) requested = null;
        if (requested is not null && !_session.IsSameOrigin(requested))
            return CapabilityResult.Failure(CapabilityFailureCause.NoAuthorizedScope,
                "Submit action is not same-origin as the navigated page.");

        if (!await Submission.WaitAsync(0, ct))
            return CapabilityResult.Failure(CapabilityFailureCause.Throttled, "A form submission is already in progress.");
        try
        {
            KeyValuePair<string, string>[] fields;
            long version;
            bool inBrowser;
            lock (FillWebFormHandler.Staged)
            {
                if (!ReferenceEquals(page, _session.Current) ||
                    _session.StagedFormPage is { } stagedPage && !ReferenceEquals(page, stagedPage))
                    return CapabilityResult.Failure(CapabilityFailureCause.NoAuthorizedScope,
                        "The staged form belongs to a different page. Fill the current form first.");
                fields = FillWebFormHandler.Staged.ToArray();
                version = FillWebFormHandler.StagingVersion;
                inBrowser = _session.StagedInBrowser;
                var approved = _session.ApprovedStaging;
                _session.ApprovedStaging = null;
                if (approved is not null && approved != version)
                    return CapabilityResult.Failure(CapabilityFailureCause.NoAuthorizedScope,
                        "The form values changed after you were asked. Submit again to review the new values.");
            }
            if (fields.Length == 0)
                return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue, "No staged fields. Fill the form first.");

            ct.ThrowIfCancellationRequested();
            if (_bridge is not null &&
                await _bridge.SubmitFormAsync(page.Url, fields.ToDictionary(), requested, ct) is { } submission)
                return Report(submission, version, sw.Elapsed);
            if (inBrowser)
                return CapabilityResult.Failure(CapabilityFailureCause.ClientUnavailable,
                    "The browser is no longer paired. Pair it again, or press the form's submit button yourself.");

            var (uri, reason) = page.FindSimpleForm(fields.Select(f => f.Key).ToArray());
            if (uri is null)
                return CapabilityResult.Failure(CapabilityFailureCause.ClientUnavailable,
                    reason + " Pair your browser with JARVIS, fill the form again, then submit.");
            if (!_session.IsSameOrigin(uri) || requested is not null && requested != uri)
                return CapabilityResult.Failure(CapabilityFailureCause.NoAuthorizedScope,
                    "The form sends its data to a different address.");
            return await PostOnceAsync(page, uri, fields, version, sw, ct);
        }
        finally
        {
            Submission.Release();
        }
    }

    private static CapabilityResult Report(BrowserFormSubmission submission, long version, TimeSpan elapsed)
    {
        switch (submission.Outcome)
        {
            case BrowserFormOutcome.NotSent:
                return CapabilityResult.Failure(CapabilityFailureCause.ClientUnavailable,
                    "I didn't submit the form. " + (submission.Error ?? "The browser refused it."), elapsed);
            case BrowserFormOutcome.Unknown:
                return CapabilityResult.Indeterminate(
                    "I submitted the form, but no result page opened. Check the browser before trying again.", elapsed);
        }
        if (submission.HttpStatus >= 400)
            return CapabilityResult.Failure(CapabilityFailureCause.Unknown,
                $"The website returned HTTP {submission.HttpStatus}. Check the browser before trying again.", elapsed);

        FillWebFormHandler.ClearStaging(version);
        // A website can answer "please correct this" with a normal page, so say what it shows.
        var title = submission.Title?.Trim();
        return CapabilityResult.Success(new
        {
            // Without the query: a GET form puts everything that was typed there.
            url = Uri.TryCreate(submission.Url, UriKind.Absolute, out var shown) ? shown.GetLeftPart(UriPartial.Path) : null,
            status = submission.HttpStatus,
            message = string.IsNullOrEmpty(title)
                ? "Form submitted. Check the page in your browser for the website's answer."
                : $"Form submitted. The page now shows \"{(title.Length > 80 ? title[..80] + "…" : title)}\"."
        }, elapsed);
    }

    private async Task<CapabilityResult> PostOnceAsync(BrowserPage page, Uri uri, KeyValuePair<string, string>[] fields, long version,
        System.Diagnostics.Stopwatch sw, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, uri)
            {
                Content = new FormUrlEncodedContent(fields)
            };
            using var resp = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (!resp.IsSuccessStatusCode)
                return CapabilityResult.Failure(CapabilityFailureCause.Unknown,
                    $"The form server returned HTTP {(int)resp.StatusCode}. The fields are still staged.", sw.Elapsed);

            // The server acknowledged the POST. Losing the optional response page
            // after this point must not turn it into a submission that looks retryable.
            FillWebFormHandler.ClearStaging(version);
            try
            {
                var body = await resp.Content.ReadAsStringAsync(deadline.Token);
                _session.TryReplace(page, new BrowserPage(uri, body, DateTimeOffset.UtcNow));
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
            {
                Logger.LogWarning(ex, "[CAP-BROW-004] Server accepted the POST but its response page could not be read");
            }
            sw.Stop();
            return CapabilityResult.Success(new { url = uri.ToString(), status = (int)resp.StatusCode }, sw.Elapsed);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            // Non-idempotent: network error mid-POST — we cannot confirm if server received/processed the form
            sw.Stop();
            Logger.LogWarning(ex, "[CAP-BROW-004] SubmitWebForm HTTP failure — outcome indeterminate");
            return CapabilityResult.Indeterminate(
                "I couldn't confirm delivery. Check whether the server received the form before retrying.", sw.Elapsed);
        }
        catch (OperationCanceledException ex)
        {
            // Timeout or cancellation mid-POST — indeterminate outcome
            sw.Stop();
            Logger.LogWarning(ex, "[CAP-BROW-004] SubmitWebForm timeout/cancellation");
            return CapabilityResult.Indeterminate(
                "I couldn't confirm delivery after the submission was interrupted. Check the server before retrying.", sw.Elapsed);
        }
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.SubmitWebForm,
        Version = SemanticVersion.V1,
        DisplayName = "Submit Web Form",
        Description = "Submits the filled form to its own site. Always confirmed (Critical).",
        CategoryCode = "BROW",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.Critical,
        PermissionScope = "BROW.Submit",
        IdempotencyClass = IdempotencyClass.NonIdempotent,
        DefaultTimeout = TimeSpan.FromSeconds(20),
        MaxTimeout = TimeSpan.FromSeconds(40),
        SupportsCancellation = true,
        SupportsCompensation = false,
        FullOfflineSupport = false,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Stable,
        RuntimeDependencies = [CapabilityId.NavigateBrowser, CapabilityId.FillWebForm]
    };
}

public sealed record SubmitWebFormArgs
{
    public string? ActionUrl { get; init; }
}
