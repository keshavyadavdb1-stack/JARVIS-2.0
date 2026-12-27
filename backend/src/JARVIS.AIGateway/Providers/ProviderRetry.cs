using System.Globalization;
using System.Text.RegularExpressions;

namespace JARVIS.AIGateway.Providers;

internal static class ProviderRetry
{
    private static readonly Regex BodyHint = new(
        @"try again in\s+(?:(\d+)m)?\s*([\d.]+)\s*(ms|s)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Server-requested wait for a rate-limited response: the Retry-After header
    /// (delta or date), else a "Please try again in 7.5s" hint in the body.
    /// </summary>
    public static TimeSpan? ParseRetryAfter(HttpResponseMessage response, string? body)
    {
        var header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta) return delta;
        if (header?.Date is { } date)
        {
            var wait = date - DateTimeOffset.UtcNow;
            return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
        }

        var m = BodyHint.Match(body ?? "");
        if (!m.Success) return null;
        var minutes = m.Groups[1].Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
        if (!double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            return null;
        return TimeSpan.FromMinutes(minutes)
             + (m.Groups[3].Value.Equals("ms", StringComparison.OrdinalIgnoreCase)
                 ? TimeSpan.FromMilliseconds(value)
                 : TimeSpan.FromSeconds(value));
    }
}
