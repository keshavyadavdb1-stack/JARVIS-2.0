using System.Diagnostics;
using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-SYS-006 — GetCurrentTime
/// Returns formatted time, date, day of week, and timezone information.
///
/// Risk: Low — read-only system time query.
/// Idempotent: yes.
///
/// Argument contract: none required (empty args record).
/// </summary>
public sealed class GetCurrentTimeHandler : CapabilityHandlerBase<GetCurrentTimeArgs>
{
    private readonly TimeProvider _clock;

    public GetCurrentTimeHandler(ILogger<GetCurrentTimeHandler> logger) : this(logger, TimeProvider.System) { }

    internal GetCurrentTimeHandler(ILogger<GetCurrentTimeHandler> logger, TimeProvider clock) : base(logger)
        => _clock = clock;

    protected override Task<CapabilityResult> ExecuteAsync(
        GetCurrentTimeArgs args, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            if (args.AmbiguousDay == true)
                return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.ClarificationRequired,
                    "Do you mean tomorrow or yesterday?"));
            var requestedZone = args.TimeZone?.Trim();
            var timeZone = ResolveTimeZone(requestedZone);
            if (timeZone is null)
                return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.ClarificationRequired,
                    $"Which time zone did you mean by '{requestedZone}'? A city such as London or a zone such as Europe/London works."));
            var offset = args.DayOffset ?? 0;
            if (offset is < -366 or > 366 || (offset != 0 && args.Component == "time"))
                return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.Unsupported,
                    "I can give the current local time or calculate the date for another day."));
            var utcNow = _clock.GetUtcNow();
            var now = TimeZoneInfo.ConvertTime(utcNow, timeZone);
            var date = now.Date.AddDays(offset);

            var result = new CurrentTimeResult
            {
                CurrentTimeUtc = utcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
                LocalTime24h   = now.ToString("HH:mm:ss"),
                LocalTime12h   = now.ToString("h:mm tt"),
                ShortDate      = date.ToString("MM/dd/yyyy", System.Globalization.CultureInfo.InvariantCulture),
                LongDate       = date.ToString("MMMM dd, yyyy"),
                DayOfWeek      = date.ToString("dddd"),
                TimezoneName   = timeZone.DisplayName,
                RequestedZone  = requestedZone,
                Component      = args.Component,
                UtcOffset      = now.ToString("zzz")
            };

            sw.Stop();
            Logger.LogDebug("[CAP-SYS-006] Time retrieved: {Time} {Date}",
                result.LocalTime12h, result.LongDate);

            return Task.FromResult(CapabilityResult.Success(result, sw.Elapsed));
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-SYS-006] Failed to retrieve time");
            return Task.FromResult(CapabilityResult.Failure(
                CapabilityFailureCause.Unknown, $"Time retrieval error: {ex.Message}", sw.Elapsed));
        }
    }

    private TimeZoneInfo? ResolveTimeZone(string? zone)
    {
        if (string.IsNullOrWhiteSpace(zone) || zone.Equals("local time", StringComparison.OrdinalIgnoreCase) ||
            zone.Equals("local", StringComparison.OrdinalIgnoreCase))
            return _clock.LocalTimeZone;
        var id = zone.ToLowerInvariant() switch
        {
            "london" or "londan" or "लंदन" or "लन्दन" or "uk" or "united kingdom" => "Europe/London",
            "new york" or "new york city" or "न्यू यॉर्क" or "न्यूयॉर्क" => "America/New_York",
            "delhi" or "new delhi" or "india" or "kolkata" or "mumbai" => "Asia/Kolkata",
            "utc" or "gmt" => "UTC",
            _ => zone
        };
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (TimeZoneNotFoundException) { return null; }
        catch (InvalidTimeZoneException) { return null; }
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId             = CapabilityId.GetCurrentTime,
        Version                  = SemanticVersion.V1,
        DisplayName              = "Get Current Time",
        Description              = "Returns formatted time, date, day of week, and timezone information.",
        OutputSchema             = "{LocalTime12h: string (formatted local time), LocalTime24h: string, CurrentTimeUtc: string, LongDate: string, DayOfWeek: string, TimezoneName: string, UtcOffset: string}",
        OutputType               = typeof(CurrentTimeResult),
        CategoryCode             = "SYS",
        OwnerModuleIdentity      = ModuleIdentity.CapabilityPlatform,
        RiskTier                 = RiskTier.Low,
        PermissionScope          = "SYS.Read",
        IdempotencyClass         = IdempotencyClass.Idempotent,
        DefaultTimeout           = TimeSpan.FromSeconds(2),
        MaxTimeout               = TimeSpan.FromSeconds(5),
        SupportsCancellation     = false,
        CancellationUnsupportedReason = "Synchronous time query.",
        SupportsCompensation     = false,
        FullOfflineSupport       = true,
        Visibility               = CapabilityVisibility.UserInvocable,
        StabilityLevel           = CapabilityStabilityLevel.Stable
    };
}

/// <summary>
/// Optional display component, calendar offset and time zone.
/// </summary>
public sealed record GetCurrentTimeArgs
{
    public string? Component { get; init; }
    public int? DayOffset { get; init; }
    public string? TimeZone { get; init; }
    public bool? AmbiguousDay { get; init; }
}

/// <summary>
/// Output payload for GetCurrentTime capability.
/// </summary>
public sealed record CurrentTimeResult
{
    public required string CurrentTimeUtc { get; init; }
    public required string LocalTime24h   { get; init; }
    public required string LocalTime12h   { get; init; }
    public required string ShortDate      { get; init; }
    public required string LongDate       { get; init; }
    public required string DayOfWeek      { get; init; }
    public required string TimezoneName   { get; init; }
    public string? RequestedZone { get; init; }
    public string? Component { get; init; }
    public required string UtcOffset      { get; init; }
}
