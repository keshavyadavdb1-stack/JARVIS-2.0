using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using JARVIS.Infrastructure.Database;
using JARVIS.Infrastructure.Updates;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace JARVIS.PluginPlatform;

/// <summary>
/// IFC-PP-01 / IFC-PP-02 — Version 1 first-party-only plugin lifecycle.
/// ADR-016: BuiltInTrusted and SignedFirstParty are the only active tiers.
/// A package declaring any dormant tier is REJECTED (never silently downgraded).
/// Quarantine never self-clears.
/// </summary>
public sealed class PluginLifecycleService : IPluginLifecycle, IPluginHealth
{
    internal static readonly HashSet<PluginTrustTier> ActiveV1Tiers =
    [
        PluginTrustTier.BuiltInTrusted,
        PluginTrustTier.SignedFirstParty
    ];

    private readonly JarvisDatabase _db;
    private readonly IEventBus _bus;
    private readonly ILogger<PluginLifecycleService> _logger;
    private readonly IAuthenticodeVerifier _verifier;
    private readonly string _signerThumbprint;
    private readonly Dictionary<string, PluginHealthState> _health = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PluginSandbox> _sandboxes = new(StringComparer.Ordinal);
    private readonly PluginHotReloader? _hotReloader;
    private readonly PluginResourceMonitor? _resourceMonitor;

    public PluginLifecycleService(
        JarvisDatabase db,
        IEventBus bus,
        ILogger<PluginLifecycleService> logger,
        IAuthenticodeVerifier verifier,
        PluginHotReloader? hotReloader = null,
        PluginResourceMonitor? resourceMonitor = null,
        string signerThumbprint = PluginBinaryTrust.UnconfiguredSigner)
    {
        _db = db;
        _bus = bus;
        _logger = logger;
        _verifier = verifier;
        _signerThumbprint = signerThumbprint;
        _hotReloader = hotReloader;
        _resourceMonitor = resourceMonitor;
    }

    public async Task<PluginLifecycleResult> InstallAsync(PluginPackage package, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(package.PluginId) || string.IsNullOrWhiteSpace(package.ManifestJson))
            return PluginLifecycleResult.Failure(PluginLifecycleFailureReason.ManifestSchemaInvalid,
                "PluginId and ManifestJson are required.");

        if (!ActiveV1Tiers.Contains(package.DeclaredTrustTier))
        {
            _logger.LogWarning("[Plugin] rejected {Id}: dormant tier {Tier}",
                package.PluginId, package.DeclaredTrustTier);
            return PluginLifecycleResult.Failure(
                PluginLifecycleFailureReason.DormantTrustTierDeclared,
                $"Trust tier '{package.DeclaredTrustTier}' is dormant in Version 1 (ADR-016). Rejected, not downgraded.");
        }

        // Parse and validate manifest JSON
        if (!PluginManifest.TryParse(package.ManifestJson, out var manifest, out var parseError))
        {
            _logger.LogWarning("[Plugin] rejected {Id}: manifest parse failed: {Error}",
                package.PluginId, parseError);
            return PluginLifecycleResult.Failure(PluginLifecycleFailureReason.ManifestSchemaInvalid,
                $"Failed to parse manifest: {parseError}");
        }

        var validation = PluginManifestValidator.Validate(manifest!);
        if (!validation.IsValid)
        {
            _logger.LogWarning("[Plugin] rejected {Id}: manifest validation failed: {Errors}",
                package.PluginId, string.Join("; ", validation.Errors));
            return PluginLifecycleResult.Failure(PluginLifecycleFailureReason.ManifestSchemaInvalid,
                string.Join("; ", validation.Errors));
        }

        // Verify manifest PluginId matches package PluginId
        if (!string.Equals(manifest!.PluginId, package.PluginId, StringComparison.Ordinal))
        {
            _logger.LogWarning("[Plugin] rejected {Id}: manifest ID mismatch (manifest={ManifestId})",
                package.PluginId, manifest.PluginId);
            return PluginLifecycleResult.Failure(PluginLifecycleFailureReason.ManifestSchemaInvalid,
                $"Manifest PluginId '{manifest.PluginId}' does not match package PluginId '{package.PluginId}'.");
        }

        if (!string.Equals(manifest.TrustTier, package.DeclaredTrustTier.ToString(), StringComparison.Ordinal))
            return PluginLifecycleResult.Failure(PluginLifecycleFailureReason.ManifestSchemaInvalid,
                "The package and manifest must declare the same trust tier.");

        // Built-ins are supplied by the host. A runtime package cannot make an
        // external DLL trusted by labeling it BuiltInTrusted.
        if (package.DeclaredTrustTier == PluginTrustTier.BuiltInTrusted && !string.IsNullOrWhiteSpace(package.BinaryPath))
            return PluginLifecycleResult.Failure(PluginLifecycleFailureReason.SignatureInvalid,
                "External plugin binaries require first-party signature verification.");

        // Signature verification for SignedFirstParty
        string? signatureThumbprint = null;
        string? signatureVerifiedAt = null;

        if (package.DeclaredTrustTier == PluginTrustTier.SignedFirstParty &&
            string.IsNullOrWhiteSpace(package.AuthenticodeSignature))
            return PluginLifecycleResult.Failure(PluginLifecycleFailureReason.SignatureInvalid,
                "SignedFirstParty packages require a non-empty Authenticode signature.");

        // Serialize declared permissions for storage
        string? declaredPermissionsJson = manifest.Permissions is not null
            ? JsonSerializer.Serialize(manifest.Permissions)
            : null;

        // Extract marketplace metadata from V2 manifest if available
        string? author = manifest.Author;
        string? description = manifest.Description;
        string? iconUrl = null;
        string? marketplaceSource = null;

        // Try parsing as V2 manifest for extended metadata
        if (PluginManifestV2.TryParse(package.ManifestJson, out var manifestV2, out _))
        {
            author = manifestV2!.Author;
            description = manifestV2.Description;
            iconUrl = manifestV2.IconUrl;
        }

        // Load a signature-verified binary into a collectible context before recording the
        // install: a plugin whose code cannot load is not installed. This runs in the host
        // process and does not restrict what the plugin can access.
        PluginSandbox? loaded = null;
        if (!string.IsNullOrWhiteSpace(package.BinaryPath))
        {
            try
            {
                loaded = new PluginSandbox(package.PluginId, package.BinaryPath, _verifier, _signerThumbprint);
                loaded.LoadPlugin();
                signatureThumbprint = loaded.VerifiedThumbprint;
                signatureVerifiedAt = DateTimeOffset.UtcNow.ToString("O");
            }
            catch (PluginBinaryTrustException ex)
            {
                loaded?.Dispose();
                _logger.LogWarning("[Plugin] rejected {Id}: signature verification failed", package.PluginId);
                _bus.Publish(new PluginSignatureVerificationFailed
                {
                    CorrelationId = CorrelationId.New(),
                    PluginId = package.PluginId,
                    DeclaredTrustTier = package.DeclaredTrustTier.ToString(),
                    VerificationDetail = ex.Verdict.Detail,
                    ActualThumbprint = ex.Verdict.Thumbprint
                });
                return PluginLifecycleResult.Failure(PluginLifecycleFailureReason.SignatureInvalid,
                    $"Authenticode verification failed: {ex.Verdict.Detail}");
            }
            catch (Exception ex)
            {
                loaded?.Dispose();
                _logger.LogWarning(ex, "[Plugin] rejected {Id}: its assembly could not be loaded", package.PluginId);
                return PluginLifecycleResult.Failure(PluginLifecycleFailureReason.InstallationFailed,
                    $"The plugin's code could not be loaded: {ex.Message}");
            }
        }

        try
        {
        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO plugins (id, version, trust_tier, manifest_json, status, fault_count, installed_at, quarantined_at,
                                     signature_verified_at, signature_thumbprint, binary_path, declared_permissions,
                                     marketplace_source, author, description, icon_url, last_updated_at)
                VALUES (@id, @ver, @tier, @manifest, @status, 0, @at, NULL,
                        @sig_verified_at, @sig_thumbprint, @binary_path, @permissions,
                        @marketplace_source, @author, @description, @icon_url, @last_updated_at)
                ON CONFLICT(id) DO UPDATE SET
                    version=@ver, trust_tier=@tier, manifest_json=@manifest, status=@status,
                    signature_verified_at=@sig_verified_at, signature_thumbprint=@sig_thumbprint,
                    binary_path=@binary_path, declared_permissions=@permissions,
                    marketplace_source=@marketplace_source, author=@author, description=@description,
                    icon_url=@icon_url, last_updated_at=@last_updated_at
                """;
            cmd.Parameters.AddWithValue("@id", package.PluginId);
            cmd.Parameters.AddWithValue("@ver", package.Version);
            cmd.Parameters.AddWithValue("@tier", package.DeclaredTrustTier.ToString());
            cmd.Parameters.AddWithValue("@manifest", package.ManifestJson);
            cmd.Parameters.AddWithValue("@status", PluginStatus.Healthy.ToString());
            cmd.Parameters.AddWithValue("@at", DateTimeOffset.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("@sig_verified_at", (object?)signatureVerifiedAt ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@sig_thumbprint", (object?)signatureThumbprint ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@binary_path", (object?)package.BinaryPath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@permissions", (object?)declaredPermissionsJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@marketplace_source", (object?)marketplaceSource ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@author", (object?)author ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@description", (object?)description ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@icon_url", (object?)iconUrl ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@last_updated_at", DateTimeOffset.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
        }, ct);
        }
        catch
        {
            loaded?.Dispose();
            throw;
        }

        if (loaded is not null)
        {
            if (_sandboxes.Remove(package.PluginId, out var previous)) previous.Dispose();
            _sandboxes[package.PluginId] = loaded;
            _logger.LogInformation("[Plugin] Loaded signed assembly for {PluginId} in a collectible context", package.PluginId);
        }


        _health[package.PluginId] = new PluginHealthState
        {
            PluginId = package.PluginId,
            Status = PluginStatus.Healthy,
            FaultCount = 0,
            AsOf = DateTimeOffset.UtcNow
        };

        _logger.LogInformation("[Plugin] installed {Id} v{Ver} tier={Tier}",
            package.PluginId, package.Version, package.DeclaredTrustTier);
        return PluginLifecycleResult.Success();
    }

    public async Task<PluginLifecycleResult> EnableAsync(string pluginId, CancellationToken ct = default)
    {
        var health = GetPluginHealth(pluginId);
        if (health is null)
            return PluginLifecycleResult.Failure(PluginLifecycleFailureReason.InstallationFailed, "Plugin not installed.");
        if (health.Status == PluginStatus.Quarantined)
            return PluginLifecycleResult.Failure(PluginLifecycleFailureReason.InstallationFailed,
                "Quarantined plugins require explicit admin action to exit quarantine (IFC-PP-02).");

        await SetStatusAsync(pluginId, PluginStatus.Healthy, ct);
        return PluginLifecycleResult.Success();
    }

    public async Task<PluginLifecycleResult> DisableAsync(string pluginId, CancellationToken ct = default)
    {
        if (GetPluginHealth(pluginId) is null)
            return PluginLifecycleResult.Failure(PluginLifecycleFailureReason.InstallationFailed, "Plugin not installed.");
        await SetStatusAsync(pluginId, PluginStatus.Unresponsive, ct);
        return PluginLifecycleResult.Success();
    }

    public async Task<PluginLifecycleResult> RemoveAsync(string pluginId, CancellationToken ct = default)
    {
        // Clean up sandbox to prevent memory leak (review finding #1)
        if (_sandboxes.TryGetValue(pluginId, out var sandbox))
        {
            sandbox.Dispose();
            _sandboxes.Remove(pluginId);
            _logger.LogInformation("[Plugin] Disposed sandbox for {PluginId}", pluginId);
        }

        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM plugins WHERE id=@id";
            cmd.Parameters.AddWithValue("@id", pluginId);
            await cmd.ExecuteNonQueryAsync(ct);
        }, ct);
        _health.Remove(pluginId);
        return PluginLifecycleResult.Success();
    }

    public IReadOnlyList<PluginHealthState> GetAllPluginHealth() => _health.Values.ToList();

    public PluginHealthState? GetPluginHealth(string pluginId) =>
        _health.TryGetValue(pluginId, out var s) ? s : null;

    /// <summary>Records a fault. Crossing the threshold quarantines and publishes EVT-15.</summary>
    public async Task RecordFaultAsync(string pluginId, string faultType, CancellationToken ct = default)
    {
        if (!_health.TryGetValue(pluginId, out var current)) return;

        var nextCount = current.FaultCount + 1;
        var nextStatus = nextCount >= 3 ? PluginStatus.Quarantined : PluginStatus.Crashed;

        _bus.Publish(new PluginFault
        {
            CorrelationId = CorrelationId.New(),
            PluginId = pluginId,
            FaultType = faultType,
            FaultCount = nextCount
        });

        await SetStatusAsync(pluginId, nextStatus, ct, nextCount);

        if (nextStatus == PluginStatus.Quarantined)
        {
            _bus.Publish(new PluginQuarantined
            {
                CorrelationId = CorrelationId.New(),
                PluginId = pluginId,
                FaultHistorySummary = $"{nextCount} faults; last={faultType}"
            });
        }
    }

    private async Task SetStatusAsync(string pluginId, PluginStatus status, CancellationToken ct, int? faultCount = null)
    {
        await _db.ExecuteWriteAsync(async conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE plugins SET status=@status, fault_count=COALESCE(@faults, fault_count),
                    quarantined_at=CASE WHEN @status='Quarantined' THEN @at ELSE quarantined_at END
                WHERE id=@id
                """;
            cmd.Parameters.AddWithValue("@id", pluginId);
            cmd.Parameters.AddWithValue("@status", status.ToString());
            cmd.Parameters.AddWithValue("@faults", (object?)faultCount ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@at", DateTimeOffset.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
        }, ct);

        if (_health.TryGetValue(pluginId, out var prev))
        {
            _health[pluginId] = prev with
            {
                Status = status,
                FaultCount = faultCount ?? prev.FaultCount,
                AsOf = DateTimeOffset.UtcNow
            };
        }
    }
}
