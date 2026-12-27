using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-EXT-001 — GetWeather with forecast support.
/// Uses wttr.in for current weather (no API key) and Open-Meteo for forecasts (free, no API key).
/// BUG-020 FIX: Added forecast support for queries like "will it rain today".
/// NEXT-8 FIX: Default location now configurable via Weather:DefaultLocation in appsettings.json.
/// If not configured, location is required in the query.
/// </summary>
public sealed class GetWeatherHandler : CapabilityHandlerBase<GetWeatherArgs>
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(12) };

    // Instance HttpClient — injected for testing; production uses the static Http default.
    private readonly HttpClient _http;
    private readonly string? _defaultLocation;

    internal GetWeatherHandler(ILogger<GetWeatherHandler> logger, HttpClient http, string? defaultLocation = null) : base(logger)
    {
        _http = http;
        _defaultLocation = defaultLocation;
    }

    public GetWeatherHandler(ILogger<GetWeatherHandler> logger) : this(logger, Http) { }
    
    public GetWeatherHandler(ILogger<GetWeatherHandler> logger, Microsoft.Extensions.Configuration.IConfiguration configuration) 
        : this(logger, Http, configuration?["Weather:DefaultLocation"])
    {
    }

    protected override async Task<CapabilityResult> ExecuteAsync(GetWeatherArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var query = args.Query ?? "";
        var offset = args.DayOffset ?? (query.Contains("tomorrow", StringComparison.OrdinalIgnoreCase) ? 1 : 0);
        if (args.UnsupportedHorizon == true || offset is < 0 or > 6)
            return CapabilityResult.Failure(CapabilityFailureCause.Unsupported,
                "I can give current conditions or a daily forecast up to six days ahead.");

        // Use configured default or require location
        string? place = null;
        if (!string.IsNullOrWhiteSpace(args.Location))
        {
            place = args.Location.Trim();
        }
        else if (!string.IsNullOrWhiteSpace(_defaultLocation))
        {
            place = _defaultLocation;
            Logger.LogInformation("[Weather] Using default location: {Location}", place);
        }
        else if ((place = await DetectLocationAsync(ct)) is not null)
        {
            Logger.LogInformation("[Weather] No location configured; using approximate location {Location}", place);
        }
        else
        {
            sw.Stop();
            return CapabilityResult.Failure(
                CapabilityFailureCause.ClarificationRequired,
                "Please specify a location: 'weather in [city]'. Or set Weather:DefaultLocation in appsettings.json.",
                sw.Elapsed);
        }
        
        var metric = args.Metric ?? (query.Contains("snow", StringComparison.OrdinalIgnoreCase) ? "snow"
            : query.Contains("rain", StringComparison.OrdinalIgnoreCase) ? "rain" : "weather");
        var forecast = args.Forecast ?? (offset > 0 || query.Contains("forecast", StringComparison.OrdinalIgnoreCase) ||
            query.StartsWith("will ", StringComparison.OrdinalIgnoreCase));

        return forecast
            ? await GetForecastAsync(place, offset, metric, sw, ct)
            : await GetCurrentWeatherAsync(place, sw, ct);
    }

    /// <summary>
    /// Approximate city from the weather provider itself (wttr.in geolocates the caller's
    /// IP when no place is given), so no additional service is contacted. Null if unknown.
    /// </summary>
    private async Task<string?> DetectLocationAsync(CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            using var resp = await _http.GetAsync("https://wttr.in/?format=%l", cts.Token);
            if (!resp.IsSuccessStatusCode) return null;
            var text = (await resp.Content.ReadAsStringAsync(cts.Token)).Trim();
            // "Sonipat, India" → "Sonipat"; reject HTML/error pages and coordinates-only answers.
            var city = text.Split(',')[0].Trim();
            return city.Length is > 0 and <= 60 && !city.Contains('<') && !char.IsDigit(city[0]) ? city : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is (HttpRequestException or OperationCanceledException))
        {
            return null;
        }
    }

    private async Task<CapabilityResult> GetCurrentWeatherAsync(string place, System.Diagnostics.Stopwatch sw, CancellationToken ct, bool forecastUnavailable = false)
    {
        var url = $"https://wttr.in/{Uri.EscapeDataString(place)}?format=3";
        
        try
        {
            using var resp = await _http.GetAsync(url, ct);
            var text = (await resp.Content.ReadAsStringAsync(ct)).Trim();
            sw.Stop();
            if (!resp.IsSuccessStatusCode)
                return CapabilityResult.Failure(CapabilityFailureCause.ClientUnavailable,
                    $"Weather provider returned {(int)resp.StatusCode}.", sw.Elapsed);
            if (string.IsNullOrWhiteSpace(text) || text.Contains('<'))
                return CapabilityResult.Failure(CapabilityFailureCause.ClientUnavailable,
                    $"Weather data is unavailable for {place}.", sw.Elapsed);
            return forecastUnavailable
                ? CapabilityResult.PartialSuccess($"The forecast for {place} is unavailable. Current conditions: {text}", sw.Elapsed)
                : CapabilityResult.Success(new { location = place, summary = text, forecast = false }, sw.Elapsed);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is (HttpRequestException or OperationCanceledException))
        {
            return CapabilityResult.Failure(CapabilityFailureCause.ClientUnavailable,
                $"Current weather is unavailable for {place}.", sw.Elapsed);
        }
    }

    private async Task<CapabilityResult> GetForecastAsync(string place, int dayOffset, string metric,
        System.Diagnostics.Stopwatch sw, CancellationToken ct)
    {
        try
        {
            var geoUrl = $"https://geocoding-api.open-meteo.com/v1/search?name={Uri.EscapeDataString(place)}&count=1&language=en&format=json";
            using var geoResp = await _http.GetAsync(geoUrl, ct);
            geoResp.EnsureSuccessStatusCode();
            using var geoDoc = JsonDocument.Parse(await geoResp.Content.ReadAsStringAsync(ct));
            if (!geoDoc.RootElement.TryGetProperty("results", out var results) || results.GetArrayLength() == 0)
                return CapabilityResult.Failure(CapabilityFailureCause.ClarificationRequired,
                    $"I couldn't find '{place}'. Which city and country should I use?", sw.Elapsed);
            var first = results[0];
            var lat = first.GetProperty("latitude").GetDouble();
            var lon = first.GetProperty("longitude").GetDouble();
            var label = first.GetProperty("name").GetString() ?? place;

            var dailyFields = "temperature_2m_min,temperature_2m_max,precipitation_probability_max,rain_sum,snowfall_sum";
            var url = FormattableString.Invariant($"https://api.open-meteo.com/v1/forecast?latitude={lat}&longitude={lon}&daily={dailyFields}&forecast_days={dayOffset + 1}&timezone=auto");
            using var response = await _http.GetAsync(url, ct);
            response.EnsureSuccessStatusCode();
            using var forecast = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var daily = forecast.RootElement.GetProperty("daily");
            var date = daily.GetProperty("time")[dayOffset].GetString();
            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var forecastDate))
                throw new JsonException("Missing local forecast date.");

            double Read(string field) => daily.GetProperty(field)[dayOffset].GetDouble();
            var summary = metric switch
            {
                "rain" => $"expected rain {Read("rain_sum"):0.#} mm, with up to {Read("precipitation_probability_max"):0}% chance of precipitation",
                "snow" => $"expected snowfall {Read("snowfall_sum"):0.#} cm",
                "temperature" => $"{Read("temperature_2m_min"):0.#} to {Read("temperature_2m_max"):0.#}°C",
                _ => $"{Read("temperature_2m_min"):0.#} to {Read("temperature_2m_max"):0.#}°C, with up to {Read("precipitation_probability_max"):0}% chance of precipitation"
            };
            var day = dayOffset switch { 0 => "today", 1 => "tomorrow", _ => forecastDate.ToString("dddd, MMMM d") };
            return CapabilityResult.Success(new { location = place, summary = $"The forecast for {label} {day} is {summary}.",
                forecast = true, dayOffset, date, metric }, sw.Elapsed);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is (HttpRequestException or OperationCanceledException or JsonException or KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException or FormatException))
        {
            Logger.LogWarning(ex, "Forecast unavailable for {Location}", place);
            var fallback = await GetCurrentWeatherAsync(place, sw, ct, forecastUnavailable: true);
            return fallback.Outcome == CapabilityResultOutcome.PartialSuccess ? fallback
                : CapabilityResult.Failure(CapabilityFailureCause.ClientUnavailable,
                    $"The forecast and current conditions are unavailable for {place}.", sw.Elapsed);
        }
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.GetWeather,
        Version = SemanticVersion.V1,
        DisplayName = "Get Weather",
        Description = "Fetches weather summary and forecast for a location. Uses free APIs (wttr.in and Open-Meteo).",
        CategoryCode = "EXT",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.Low,
        PermissionScope = "EXT.Weather",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout = TimeSpan.FromSeconds(15),
        MaxTimeout = TimeSpan.FromSeconds(30),
        SupportsCancellation = true,
        SupportsCompensation = false,
        FullOfflineSupport = false,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Stable
    };
}

public sealed record GetWeatherArgs
{
    public string? Location { get; init; }
    public string? Query { get; init; }
    public int? DayOffset { get; init; }
    public bool? Forecast { get; init; }
    public string? Metric { get; init; }
    public bool? UnsupportedHorizon { get; init; }
}

