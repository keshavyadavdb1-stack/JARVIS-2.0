using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Updates;
using Microsoft.Extensions.Logging;

namespace JARVIS.PluginPlatform;

/// <summary>
/// Plugin marketplace for discovering and installing plugins.
/// Loads plugin feed from JSON file or URL, downloads packages, verifies signatures.
/// ADR-016: Fail-closed security - reject invalid signatures.
/// </summary>
public sealed class PluginMarketplace
{
    private readonly IPluginLifecycle _lifecycle;
    private readonly IAuthenticodeVerifier _verifier;
    private readonly ILogger<PluginMarketplace> _logger;
    private readonly HttpClient _httpClient;
    private readonly string _pluginsDirectory;

    private const string DEFAULT_FEED_URL = "file://plugins/marketplace/plugin-feed.json";
    private readonly string _signerThumbprint;

    public PluginMarketplace(
        IPluginLifecycle lifecycle,
        IAuthenticodeVerifier verifier,
        ILogger<PluginMarketplace> logger,
        string pluginsDirectory,
        string signerThumbprint = PluginBinaryTrust.UnconfiguredSigner)
    {
        _lifecycle = lifecycle;
        _verifier = verifier;
        _signerThumbprint = signerThumbprint;
        _logger = logger;
        _pluginsDirectory = pluginsDirectory;
        _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(5)
        };
    }

    /// <summary>
    /// Loads plugin feed from JSON file or URL.
    /// Returns list of available plugins from marketplace.
    /// </summary>
    public async Task<List<PluginManifestV2>> LoadFeedAsync(string? feedUrl = null, CancellationToken ct = default)
    {
        feedUrl ??= DEFAULT_FEED_URL;

        _logger.LogInformation("[PluginMarketplace] Loading feed from {Url}", feedUrl);

        try
        {
            string feedJson;

            if (feedUrl.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                // Local file path
                var filePath = feedUrl.Substring("file://".Length);
                if (!File.Exists(filePath))
                {
                    _logger.LogWarning("[PluginMarketplace] Feed file not found: {Path}", filePath);
                    return new List<PluginManifestV2>();
                }
                feedJson = await File.ReadAllTextAsync(filePath, ct);
            }
            else
            {
                // HTTP URL
                var response = await _httpClient.GetAsync(feedUrl, ct);
                response.EnsureSuccessStatusCode();
                feedJson = await response.Content.ReadAsStringAsync(ct);
            }

            var feed = JsonSerializer.Deserialize<PluginFeed>(feedJson, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });

            if (feed?.Plugins is null)
            {
                _logger.LogWarning("[PluginMarketplace] Feed JSON is invalid or empty");
                return new List<PluginManifestV2>();
            }

            _logger.LogInformation("[PluginMarketplace] Loaded {Count} plugins from feed", feed.Plugins.Count);
            return feed.Plugins;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[PluginMarketplace] Failed to load feed from {Url}", feedUrl);
            return new List<PluginManifestV2>();
        }
    }

    /// <summary>
    /// Downloads and installs a plugin from marketplace.
    /// Verifies signature before installation.
    /// </summary>
    public async Task<PluginLifecycleResult> InstallFromMarketplaceAsync(
        string pluginId,
        string packageUrl,
        CancellationToken ct = default)
    {
        _logger.LogInformation("[PluginMarketplace] Installing {PluginId} from {Url}", pluginId, packageUrl);

        try
        {
            // Download plugin package (ZIP file)
            var packagePath = Path.Combine(Path.GetTempPath(), $"{pluginId}_{Guid.NewGuid()}.zip");
            
            await DownloadPackageAsync(packageUrl, packagePath, ct);

            // Extract to plugins directory
            var extractPath = Path.Combine(_pluginsDirectory, pluginId);
            if (Directory.Exists(extractPath))
            {
                Directory.Delete(extractPath, recursive: true);
            }
            Directory.CreateDirectory(extractPath);

            ZipFile.ExtractToDirectory(packagePath, extractPath);

            // Find manifest.json
            var manifestPath = Path.Combine(extractPath, "manifest.json");
            if (!File.Exists(manifestPath))
            {
                _logger.LogError("[PluginMarketplace] Manifest not found in package: {PluginId}", pluginId);
                return PluginLifecycleResult.Failure(
                    PluginLifecycleFailureReason.ManifestSchemaInvalid,
                    "Manifest file not found in package.");
            }

            var manifestJson = await File.ReadAllTextAsync(manifestPath, ct);
            
            if (!PluginManifestV2.TryParse(manifestJson, out var manifest, out var parseError))
            {
                _logger.LogError("[PluginMarketplace] Invalid manifest for {PluginId}: {Error}", pluginId, parseError);
                return PluginLifecycleResult.Failure(
                    PluginLifecycleFailureReason.ManifestSchemaInvalid,
                    $"Invalid manifest: {parseError}");
            }

            // Find plugin DLL
            var dllPath = Path.Combine(extractPath, manifest!.DllFileName);
            if (!File.Exists(dllPath))
            {
                _logger.LogError("[PluginMarketplace] DLL not found: {Path}", dllPath);
                return PluginLifecycleResult.Failure(
                    PluginLifecycleFailureReason.InstallationFailed,
                    $"Plugin DLL not found: {manifest.DllFileName}");
            }

            // Verify signature (fail-closed security)
            var verdict = _verifier.Verify(dllPath, _signerThumbprint);
            if (!verdict.Trusted)
            {
                _logger.LogWarning("[PluginMarketplace] Signature verification failed for {PluginId}: {Detail}",
                    pluginId, verdict.Detail);
                return PluginLifecycleResult.Failure(
                    PluginLifecycleFailureReason.SignatureInvalid,
                    $"Signature verification failed: {verdict.Detail}");
            }

            // Create PluginPackage and install via IPluginLifecycle
            var package = new PluginPackage
            {
                PluginId = manifest.PluginId,
                Version = manifest.Version,
                DeclaredTrustTier = Enum.TryParse<PluginTrustTier>(manifest.TrustTier, out var tier)
                    ? tier
                    : PluginTrustTier.SignedFirstParty,
                ManifestJson = manifestJson,
                AuthenticodeSignature = verdict.Thumbprint ?? string.Empty,
                BinaryPath = dllPath
            };

            var result = await _lifecycle.InstallAsync(package, ct);

            // Cleanup temp file
            try { File.Delete(packagePath); } catch { /* ignore */ }

            _logger.LogInformation("[PluginMarketplace] Installation {Result} for {PluginId}",
                result.Succeeded ? "succeeded" : "failed", pluginId);

            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[PluginMarketplace] Installation failed for {PluginId}", pluginId);
            return PluginLifecycleResult.Failure(
                PluginLifecycleFailureReason.InstallationFailed,
                $"Installation error: {ex.Message}");
        }
    }

    private async Task DownloadPackageAsync(string packageUrl, string destinationPath, CancellationToken ct)
    {
        if (packageUrl.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            // Local file copy
            var sourcePath = packageUrl.Substring("file://".Length);
            File.Copy(sourcePath, destinationPath, overwrite: true);
        }
        else
        {
            // HTTP download
            using var response = await _httpClient.GetAsync(packageUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();

            using var fileStream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
            await response.Content.CopyToAsync(fileStream, ct);
        }

        _logger.LogInformation("[PluginMarketplace] Downloaded package to {Path}", destinationPath);
    }
}

internal sealed record PluginFeed
{
    public List<PluginManifestV2> Plugins { get; init; } = new();
}
