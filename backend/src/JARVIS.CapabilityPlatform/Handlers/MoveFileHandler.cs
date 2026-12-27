using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>CAP-FILE-003 — MoveFile. Both ends must be under the user profile. Collision = fail.</summary>
public sealed class MoveFileHandler : CapabilityHandlerBase<MoveFileArgs>
{
    public MoveFileHandler(ILogger<MoveFileHandler> logger) : base(logger) { }

    protected override Task<CapabilityResult> ExecuteAsync(MoveFileArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (!UserProfilePaths.TryResolveUnderProfile(args.Source, out var src, out var err))
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.NoAuthorizedScope, err!));
        if (!UserProfilePaths.TryResolveUnderProfile(args.Destination, out var dest, out err))
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.NoAuthorizedScope, err!));
        if (!File.Exists(src))
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.NotFound, $"Source not found: {src}"));
        // "move a.txt to Documents": an existing folder is the target directory.
        if (Directory.Exists(dest))
            dest = Path.Combine(dest, Path.GetFileName(src));
        if (File.Exists(dest) || Directory.Exists(dest))
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.InvalidValue,
                "Destination already exists — refusing to overwrite (§11.4 collision)."));

        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        File.Move(src, dest);
        sw.Stop();
        return Task.FromResult(CapabilityResult.Success(new { source = src, destination = dest }, sw.Elapsed));
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.MoveFile,
        OutputSchema = "{source: string (absolute), destination: string (absolute)}",
        Version = SemanticVersion.V1,
        DisplayName = "Move File",
        Description = "Moves a file within the user profile. No overwrite, no symlink.",
        CategoryCode = "FILE",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.Medium,
        PermissionScope = "FILE.Write(scope:UserProfile)",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout = TimeSpan.FromSeconds(10),
        MaxTimeout = TimeSpan.FromSeconds(30),
        SupportsCancellation = false,
        CancellationUnsupportedReason = "Filesystem move is a single OS call.",
        SupportsCompensation = true,
        CompensationCapabilityId = CapabilityId.MoveFile,
        FullOfflineSupport = true,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Stable
    };
}

public sealed record MoveFileArgs
{
    public required string Source { get; init; }
    public required string Destination { get; init; }
}
