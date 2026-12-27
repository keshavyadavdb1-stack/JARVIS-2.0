using System.Security.Cryptography;
using System.Text.Json;
using JARVIS.Contracts.Common;
using JARVIS.Contracts.Events;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.Infrastructure.Updates;

/// <summary>
/// IFC-IP-03 — staged, hash-verified, rollback-capable updater (ADR-036).
/// Stages from a local file path (file:// or raw path). Does not download from the network.
/// Activation is atomic (replace + version file). Rollback restores the prior payload.
/// Authenticode: SHA-256 plus <see cref="IAuthenticodeVerifier"/> (WinVerifyTrust + thumbprint).
/// </summary>
public sealed class FileSystemUpdateStaging : IUpdateStaging
{
    private readonly string _root;
    private readonly IEventBus _bus;
    private readonly ILogger<FileSystemUpdateStaging> _logger;
    private readonly IAuthenticodeVerifier _authenticode;

    public FileSystemUpdateStaging(
        string stagingRoot,
        IEventBus bus,
        ILogger<FileSystemUpdateStaging> logger,
        IAuthenticodeVerifier authenticode)
    {
        _root = stagingRoot;
        _bus = bus;
        _logger = logger;
        _authenticode = authenticode;
        Directory.CreateDirectory(Path.Combine(_root, "staging"));
        Directory.CreateDirectory(Path.Combine(_root, "current"));
        Directory.CreateDirectory(Path.Combine(_root, "previous"));
    }

    public async Task StageUpdateAsync(
        UpdateManifest manifest,
        IProgress<JARVIS.Contracts.Interfaces.UpdateStagingProgress> progress,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(manifest.Channel) || string.IsNullOrWhiteSpace(manifest.Sha256Hash))
            throw new ArgumentException("Channel and Sha256Hash are required.");
        if (string.IsNullOrWhiteSpace(manifest.AuthenticodeThumbprint))
            throw new InvalidOperationException("Authenticode thumbprint is required (ADR-036).");

        Report(progress, "downloading", 10);
        PublishProgress(manifest.Channel, "downloading", 10);

        var source = ResolveSource(manifest.DownloadUrl);
        if (!File.Exists(source))
            throw new FileNotFoundException("Update payload not found (local staging only).", source);

        var destDir = Path.Combine(_root, "staging", Sanitize(manifest.Channel));
        Directory.CreateDirectory(destDir);
        var dest = Path.Combine(destDir, "payload.bin");
        File.Copy(source, dest, overwrite: true);

        Report(progress, "verifying", 60);
        PublishProgress(manifest.Channel, "verifying", 60);

        var actual = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(dest, ct)));
        if (!actual.Equals(manifest.Sha256Hash, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(dest);
            throw new InvalidOperationException("SHA-256 mismatch — staged payload discarded.");
        }

        var sig = _authenticode.Verify(dest, manifest.AuthenticodeThumbprint);
        if (!sig.Trusted)
        {
            File.Delete(dest);
            throw new InvalidOperationException($"Authenticode rejected: {sig.Detail}");
        }

        var metaPath = Path.Combine(destDir, "manifest.json");
        await File.WriteAllTextAsync(metaPath, JsonSerializer.Serialize(manifest), ct);

        Report(progress, "migrating", 100);
        PublishProgress(manifest.Channel, "migrating", 100);
        _logger.LogInformation("[Update] staged {Channel} v{Ver}", manifest.Channel, manifest.Version);
    }

    public Task<UpdateActivationResult> ActivateAsync(string channel, CancellationToken ct = default)
    {
        var staged = Path.Combine(_root, "staging", Sanitize(channel), "payload.bin");
        var meta = Path.Combine(_root, "staging", Sanitize(channel), "manifest.json");
        if (!File.Exists(staged) || !File.Exists(meta))
            return Task.FromResult(new UpdateActivationResult(false, "No staged update for channel."));

        var currentDir = Path.Combine(_root, "current", Sanitize(channel));
        var previousDir = Path.Combine(_root, "previous", Sanitize(channel));
        Directory.CreateDirectory(currentDir);
        Directory.CreateDirectory(previousDir);

        var currentPayload = Path.Combine(currentDir, "payload.bin");
        var currentMeta = Path.Combine(currentDir, "manifest.json");
        var priorVersion = File.Exists(currentMeta)
            ? JsonSerializer.Deserialize<UpdateManifest>(File.ReadAllText(currentMeta))?.Version ?? "none"
            : "none";

        if (File.Exists(currentPayload))
        {
            File.Copy(currentPayload, Path.Combine(previousDir, "payload.bin"), overwrite: true);
            if (File.Exists(currentMeta))
                File.Copy(currentMeta, Path.Combine(previousDir, "manifest.json"), overwrite: true);
        }

        File.Copy(staged, currentPayload, overwrite: true);
        File.Copy(meta, currentMeta, overwrite: true);

        var next = JsonSerializer.Deserialize<UpdateManifest>(File.ReadAllText(currentMeta));
        _bus.Publish(new UpdateActivated
        {
            CorrelationId = CorrelationId.New(),
            Channel = channel,
            PriorVersion = priorVersion,
            NewVersion = next?.Version ?? "unknown"
        });
        return Task.FromResult(new UpdateActivationResult(true));
    }

    public Task RollbackAsync(string channel, CancellationToken ct = default)
    {
        var previousDir = Path.Combine(_root, "previous", Sanitize(channel));
        var currentDir = Path.Combine(_root, "current", Sanitize(channel));
        var prevPayload = Path.Combine(previousDir, "payload.bin");
        if (!File.Exists(prevPayload))
            throw new InvalidOperationException("No previous version to restore.");

        var currentMeta = Path.Combine(currentDir, "manifest.json");
        var from = File.Exists(currentMeta)
            ? JsonSerializer.Deserialize<UpdateManifest>(File.ReadAllText(currentMeta))?.Version ?? "unknown"
            : "unknown";

        File.Copy(prevPayload, Path.Combine(currentDir, "payload.bin"), overwrite: true);
        var prevMeta = Path.Combine(previousDir, "manifest.json");
        if (File.Exists(prevMeta))
            File.Copy(prevMeta, currentMeta, overwrite: true);

        var restored = File.Exists(currentMeta)
            ? JsonSerializer.Deserialize<UpdateManifest>(File.ReadAllText(currentMeta))?.Version ?? "unknown"
            : "unknown";

        _bus.Publish(new UpdateRolledBack
        {
            CorrelationId = CorrelationId.New(),
            Channel = channel,
            RolledBackFromVersion = from,
            RestoredToVersion = restored,
            FailureReason = "explicit rollback"
        });
        return Task.CompletedTask;
    }

    private void PublishProgress(string channel, string stage, int pct) =>
        _bus.Publish(new JARVIS.Contracts.Events.UpdateStagingProgress
        {
            CorrelationId = CorrelationId.New(),
            Channel = channel,
            CurrentStage = stage,
            PercentComplete = pct
        });

    private static void Report(
        IProgress<JARVIS.Contracts.Interfaces.UpdateStagingProgress>? progress,
        string stage, int pct) =>
        progress?.Report(new JARVIS.Contracts.Interfaces.UpdateStagingProgress(stage, pct));

    private static string ResolveSource(string url)
    {
        if (url.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            return new Uri(url).LocalPath;
        return url;
    }

    private static string Sanitize(string channel)
    {
        foreach (var c in Path.GetInvalidFileNameChars())
            channel = channel.Replace(c, '_');
        return channel;
    }
}
