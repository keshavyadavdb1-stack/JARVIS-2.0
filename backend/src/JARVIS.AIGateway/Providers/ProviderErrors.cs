using System.Net;
using System.Text.RegularExpressions;
using JARVIS.Contracts.Interfaces;

namespace JARVIS.AIGateway.Providers;

/// <summary>Turns a provider's HTTP error into a typed reason. The body is only classified, never kept.</summary>
internal static class ProviderErrors
{
    private const RegexOptions O = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    // Gemini answers an invalid key with 400, not 401.
    private static readonly Regex BadKey = new(@"api[_ ]key[_ ](?:invalid|not[_ ]valid|expired)|invalid[_ ]api[_ ]key", O);
    private static readonly Regex AboutTheKey = new(@"api[_ ]key|credential|permission[_ ]denied|unauthori[sz]ed|authenticat", O);
    private static readonly Regex NoCredit = new(@"insufficient[_ ](?:quota|credits?|balance|funds)|billing|PerDay|credit balance", O);
    private static readonly Regex ShortLimit = new(@"per\s*(?:minute|second)|rate[_ ]limit", O);
    private static readonly Regex NoModel = new(@"model[_ ](?:not[_ ]found|decommissioned|not[_ ]active)|does not exist|is not (?:found|supported)|no endpoints found|not a valid model|decommissioned", O);

    public const string MissingKeyReason = "API key not configured";
    public const string EmptyReplyReason = "No tokens received";
    public const string InterruptedReason = "Provider stream incomplete.";

    public static ProviderErrorKind Classify(HttpStatusCode status, string? body)
    {
        body ??= "";
        return status switch
        {
            HttpStatusCode.Unauthorized => ProviderErrorKind.AuthFailure,
            // 403 is also how a blocked network or region and a moderated request answer.
            HttpStatusCode.Forbidden => AboutTheKey.IsMatch(body) ? ProviderErrorKind.AuthFailure : ProviderErrorKind.RequestRejected,
            HttpStatusCode.PaymentRequired => ProviderErrorKind.QuotaExceeded,
            HttpStatusCode.TooManyRequests =>
                NoCredit.IsMatch(body) && !ShortLimit.IsMatch(body) ? ProviderErrorKind.QuotaExceeded : ProviderErrorKind.RateLimited,
            HttpStatusCode.NotFound => ProviderErrorKind.ModelUnavailable,
            HttpStatusCode.BadRequest when BadKey.IsMatch(body) => ProviderErrorKind.AuthFailure,
            HttpStatusCode.BadRequest when NoModel.IsMatch(body) => ProviderErrorKind.ModelUnavailable,
            HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => ProviderErrorKind.Timeout,
            >= HttpStatusCode.InternalServerError => ProviderErrorKind.ServiceUnavailable,
            HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.UnprocessableEntity => ProviderErrorKind.RequestRejected,
            _ => ProviderErrorKind.Unknown
        };
    }

    public static async Task<ProviderException> FromResponseAsync(string provider, HttpResponseMessage response, CancellationToken ct)
    {
        var body = await response.Content.ReadAsStringAsync(ct);
        var kind = Classify(response.StatusCode, body);
        return new ProviderException($"{provider} {(int)response.StatusCode}", kind, retriable: kind == ProviderErrorKind.RateLimited)
        {
            RetryAfter = ProviderRetry.ParseRetryAfter(response, body)
        };
    }

    public static AIProviderFailureKind ToFailure(Exception error) => error switch
    {
        ProviderException provider => ToFailure(provider.Kind),
        OperationCanceledException or TimeoutException => AIProviderFailureKind.TimedOut,
        HttpRequestException or IOException => AIProviderFailureKind.Unreachable,
        System.Text.Json.JsonException => AIProviderFailureKind.IncompleteResponse,
        _ => AIProviderFailureKind.Unknown
    };

    private static AIProviderFailureKind ToFailure(ProviderErrorKind kind) => kind switch
    {
        ProviderErrorKind.AuthFailure        => AIProviderFailureKind.CredentialsRejected,
        ProviderErrorKind.RateLimited        => AIProviderFailureKind.RateLimited,
        ProviderErrorKind.QuotaExceeded      => AIProviderFailureKind.QuotaExhausted,
        ProviderErrorKind.ModelUnavailable   => AIProviderFailureKind.ModelUnavailable,
        ProviderErrorKind.ContentPolicyRejected or ProviderErrorKind.RequestRejected => AIProviderFailureKind.RequestRejected,
        ProviderErrorKind.Timeout            => AIProviderFailureKind.TimedOut,
        ProviderErrorKind.NetworkError       => AIProviderFailureKind.Unreachable,
        ProviderErrorKind.InvalidResponse    => AIProviderFailureKind.IncompleteResponse,
        ProviderErrorKind.ServiceUnavailable => AIProviderFailureKind.ServiceUnavailable,
        _                                    => AIProviderFailureKind.Unknown
    };

    /// <summary>Why a provider whose circuit is open is being skipped, from the reason it recorded.</summary>
    public static AIProviderFailureKind FromRecordedReason(string? reason)
    {
        switch (reason)
        {
            case null: return AIProviderFailureKind.Unknown;
            case MissingKeyReason: return AIProviderFailureKind.NotConfigured;
            case EmptyReplyReason or InterruptedReason: return AIProviderFailureKind.IncompleteResponse;
        }
        // "Provider attempt failed (AuthFailure)."
        var name = Regex.Match(reason, @"\((\w+)\)").Groups[1].Value;
        if (Enum.TryParse<ProviderErrorKind>(name, out var kind)) return ToFailure(kind);
        return name.Contains("Cancel", StringComparison.Ordinal) || name == nameof(TimeoutException)
            ? AIProviderFailureKind.TimedOut : AIProviderFailureKind.Unknown;
    }

    /// <summary>Sends a read-only request that needs the key, and reads only whether the key was accepted.</summary>
    public static async Task<ApiKeyCheck> CheckKeyAsync(HttpClient http, HttpRequestMessage request, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var owned = request;
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.IsSuccessStatusCode) return ApiKeyCheck.Accepted;
            return Classify(response.StatusCode, await response.Content.ReadAsStringAsync(deadline.Token)) == ProviderErrorKind.AuthFailure
                ? ApiKeyCheck.Rejected : ApiKeyCheck.NotChecked;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return ApiKeyCheck.NotChecked;
        }
    }
}

/// <summary>Asks the provider's own adapter about a key. Nothing is generated, stored or logged.</summary>
internal sealed class ApiKeyChecker(Func<string, IProviderAdapter?> adapters) : ICheckApiKey
{
    public Task<ApiKeyCheck> CheckAsync(string providerId, string apiKey, CancellationToken ct = default) =>
        // A key with spaces or other characters that cannot be sent is a paste mistake.
        apiKey.Length == 0 || apiKey.Any(c => c is <= ' ' or > '~') ? Task.FromResult(ApiKeyCheck.Rejected)
            : adapters(providerId)?.CheckKeyAsync(apiKey, ct) ?? Task.FromResult(ApiKeyCheck.NotChecked);
}
