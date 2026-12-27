using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace JARVIS.Infrastructure.Configuration;

/// <summary>Validates, persists and applies the profile's permitted user settings.</summary>
public sealed class UserConfigOverlay : IConfigurationMutation
{
    private static readonly HashSet<string> Allowed = new(StringComparer.OrdinalIgnoreCase)
    {
        "Shell:AlwaysOnTop", "Shell:StartMinimised", "AI:PreferredProvider", "AI:Temperature",
        "AI:MaxTokensPerTurn", "AI:MaxCostPerTurnUsd", "Logging:LogLevel:Default",
        "BrowserBridge:Enabled"
    };

    private readonly string _path;
    private readonly IConfigurationRoot _liveValues;
    private readonly IConfiguration _trustedOverrides;
    private readonly IEventBus _bus;
    private readonly ILogger<UserConfigOverlay> _logger;
    private readonly object _gate = new();

    public UserConfigOverlay(string overlayPath, IConfigurationRoot liveValues,
        IConfiguration trustedOverrides, IEventBus bus, ILogger<UserConfigOverlay> logger)
    {
        _path = overlayPath;
        _liveValues = liveValues;
        _trustedOverrides = trustedOverrides;
        _bus = bus;
        _logger = logger;
    }

    internal static bool RequiresRestart(string key) =>
        !key.Equals("Shell:AlwaysOnTop", StringComparison.OrdinalIgnoreCase) &&
        !key.Equals("Logging:LogLevel:Default", StringComparison.OrdinalIgnoreCase) && Allowed.Contains(key);

    // This root contains only validated user settings. Update it independently of the
    // composite root so trusted providers remain authoritative.
    public static IConfigurationRoot Load(string path, Action<string> report)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        ReadValues(path, values, report);
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    public Task<ConfigurationMutationResult> SetAsync(string key, string value, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(key))
            return Task.FromResult(Fail("Key is required."));
        if (JarvisConfigurationSnapshot.IsSecretClassified(key))
            return Task.FromResult(Fail("Secret-classified settings require the secrets adapter."));
        if (!Allowed.Contains(key))
            return Task.FromResult(Fail("This setting is security-relevant or outside the user allowlist."));
        if (_trustedOverrides[key] is not null)
            return Task.FromResult(Fail("This setting is managed by a trusted configuration override."));
        if (!ValidValue(key, value))
            return Task.FromResult(Fail("The value is invalid for this setting."));

        var restart = RequiresRestart(key);
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            if (!ReadValues(_path, values, message => _logger.LogWarning("{OverlayWarning}", message)))
                return Task.FromResult(Fail("The existing user configuration cannot be read. It was preserved."));

            values[key] = value;
            try { WriteAtomically(values); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("User settings could not be saved ({ErrorType}).", ex.GetType().Name);
                return Task.FromResult(Fail("The user configuration could not be saved."));
            }

            if (!restart)
            {
                _liveValues[key] = value;
                _liveValues.Reload();
            }
        }
        _bus.Publish(new ConfigurationChanged
        {
            CorrelationId = CorrelationId.New(),
            ChangedKeys = [key],
            AnyRestartRequiredChangesQueued = restart
        });
        return Task.FromResult(new ConfigurationMutationResult { Succeeded = true, RestartRequired = restart });
    }

    private static bool ReadValues(string path, Dictionary<string, string?> values, Action<string> report)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                report("User configuration must be a JSON object. The file was ignored.");
                return false;
            }

            var rejected = 0;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, element) in Leaves(document.RootElement))
            {
                var value = element.ValueKind switch
                {
                    JsonValueKind.String => element.GetString(),
                    JsonValueKind.True or JsonValueKind.False or JsonValueKind.Number => element.GetRawText(),
                    _ => null
                };
                if (!seen.Add(key))
                {
                    values.Remove(key);
                    rejected++;
                }
                else if (Allowed.Contains(key) && !JarvisConfigurationSnapshot.IsSecretClassified(key) &&
                    value is not null && ValidValue(key, value))
                    values.Add(key, value);
                else
                    rejected++;
            }
            if (rejected > 0)
                report($"Ignored {rejected} invalid, duplicate or protected user configuration entries.");
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            report($"User configuration could not be read ({ex.GetType().Name}). The file was preserved.");
            return false;
        }
    }

    private static IEnumerable<(string Key, JsonElement Value)> Leaves(JsonElement root, string prefix = "")
    {
        foreach (var property in root.EnumerateObject())
        {
            var key = prefix + property.Name;
            if (property.Value.ValueKind == JsonValueKind.Object)
            {
                foreach (var child in Leaves(property.Value, key + ":"))
                    yield return child;
            }
            else
                yield return (key, property.Value);
        }
    }

    private static bool ValidValue(string key, string value) => key.ToUpperInvariant() switch
    {
        "SHELL:ALWAYSONTOP" or "SHELL:STARTMINIMISED" => bool.TryParse(value, out _),
        "AI:PREFERREDPROVIDER" => value is "groq" or "gemini" or "openrouter",
        "AI:TEMPERATURE" => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var temp) &&
            temp is >= 0 and <= 2,
        "AI:MAXTOKENSPERTURN" => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var tokens) &&
            tokens > 0,
        "AI:MAXCOSTPERTURNUSD" => decimal.TryParse(value, NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var cost) && cost >= 0,
        "LOGGING:LOGLEVEL:DEFAULT" => Enum.GetNames<LogLevel>().Contains(value, StringComparer.OrdinalIgnoreCase),
        "BROWSERBRIDGE:ENABLED" => bool.TryParse(value, out _),
        _ => false
    };

    private void WriteAtomically(Dictionary<string, string?> values)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var root = new JsonObject();
        foreach (var (key, value) in values)
        {
            var parts = key.Split(':');
            var section = root;
            foreach (var part in parts[..^1])
            {
                if (section[part] is null) section[part] = new JsonObject();
                section = (JsonObject)section[part]!;
            }
            section[parts[^1]] = value;
        }
        var temporary = $"{_path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, root, new JsonSerializerOptions { WriteIndented = true });
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static ConfigurationMutationResult Fail(string detail) =>
        new() { Succeeded = false, RestartRequired = false, FailureDetail = detail };
}
