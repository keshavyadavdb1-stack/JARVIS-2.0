using JARVIS.Contracts.Capabilities;
using JARVIS.Contracts.Interfaces;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>CAP-PLUG-001 — InstallPlugin via IFC-PP-01 (V1 first-party only).</summary>
public sealed class InstallPluginHandler : CapabilityHandlerBase<InstallPluginArgs>
{
    private readonly IPluginLifecycle _plugins;

    public InstallPluginHandler(IPluginLifecycle plugins, ILogger<InstallPluginHandler> logger)
        : base(logger) => _plugins = plugins;

    protected override async Task<CapabilityResult> ExecuteAsync(InstallPluginArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(args.PluginId) || string.IsNullOrWhiteSpace(args.ManifestJson))
            return CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                "InstallPlugin requires pluginId and manifestJson.");

        if (!Enum.TryParse<PluginTrustTier>(args.TrustTier, ignoreCase: true, out var tier))
            tier = PluginTrustTier.SignedFirstParty;

        var result = await _plugins.InstallAsync(new PluginPackage
        {
            PluginId = args.PluginId,
            Version = args.Version ?? "1.0.0",
            DeclaredTrustTier = tier,
            ManifestJson = args.ManifestJson,
            AuthenticodeSignature = args.Signature ?? "",
            BinaryPath = args.BinaryPath
        }, ct);
        sw.Stop();
        return result.Succeeded
            ? CapabilityResult.Success(new { pluginId = args.PluginId }, sw.Elapsed)
            : CapabilityResult.Failure(CapabilityFailureCause.Unsupported,
                result.FailureDetail ?? result.FailureReason?.ToString() ?? "install failed", sw.Elapsed);
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.InstallPlugin,
        Version = SemanticVersion.V1,
        DisplayName = "Install Plugin",
        Description = "Installs a first-party plugin. Dormant trust tiers are rejected (ADR-016).",
        CategoryCode = "PLUG",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.High,
        PermissionScope = "PLUG.Install",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout = TimeSpan.FromSeconds(10),
        MaxTimeout = TimeSpan.FromSeconds(30),
        SupportsCancellation = true,
        SupportsCompensation = true,
        CompensationCapabilityId = CapabilityId.EnableDisablePlugin,
        FullOfflineSupport = true,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Stable
    };
}

public sealed record InstallPluginArgs
{
    public required string PluginId { get; init; }
    public required string ManifestJson { get; init; }
    public string? Version { get; init; }
    public string? TrustTier { get; init; }
    public string? Signature { get; init; }
    /// <summary>
    /// File system path to the plugin binary (DLL/EXE) for Authenticode verification.
    /// Required for SignedFirstParty tier; optional for BuiltInTrusted tier.
    /// </summary>
    public string? BinaryPath { get; init; }
}
