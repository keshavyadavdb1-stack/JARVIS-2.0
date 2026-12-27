using JARVIS.Contracts.Capabilities;
using Microsoft.Extensions.Logging;

namespace JARVIS.CapabilityPlatform.Handlers;

/// <summary>
/// CAP-FILE-010 — RenameFile
/// Renames a file or directory. Validates both source and destination paths.
/// </summary>
public sealed class RenameFileHandler : CapabilityHandlerBase<RenameFileArgs>
{
    public RenameFileHandler(ILogger<RenameFileHandler> logger) : base(logger) { }

    protected override Task<CapabilityResult> ExecuteAsync(RenameFileArgs args, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // Validate source path
        if (!UserProfilePaths.TryResolveUnderProfile(args.oldPath, out var fullOld, out var err))
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.NoAuthorizedScope, err!));

        // Validate destination path
        // A new name without a folder stays beside the original; resolving it on its own would
        // move the file to the top of the user profile.
        var newName = args.newPath?.Trim().Trim('"', '\'') ?? "";
        var newPath = newName.Length > 0 && Path.GetFileName(newName) == newName && newName is not ("." or "..")
            ? Path.Combine(Path.GetDirectoryName(fullOld)!, newName) : args.newPath!;
        if (!UserProfilePaths.TryResolveUnderProfile(newPath, out var fullNew, out var errNew))
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.NoAuthorizedScope, errNew!));

        try
        {
            // Check if source exists
            bool isFile = File.Exists(fullOld);
            bool isDirectory = Directory.Exists(fullOld);

            if (!isFile && !isDirectory)
                return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.NotFound, $"Not found: {fullOld}"));

            // Check if destination already exists
            if (File.Exists(fullNew) || Directory.Exists(fullNew))
            {
                // If renaming to the same name, treat as no-op (idempotent)
                if (string.Equals(fullOld, fullNew, StringComparison.OrdinalIgnoreCase))
                {
                    sw.Stop();
                    Logger.LogInformation("[CAP-FILE-010] Rename no-op: source and destination are the same '{Path}'", fullOld);
                    return Task.FromResult(CapabilityResult.Success(
                        new { oldPath = fullOld, newPath = fullNew, noOp = true }, sw.Elapsed));
                }

                return Task.FromResult(CapabilityResult.Failure(
                    CapabilityFailureCause.InvalidValue,
                    $"Destination already exists: {fullNew}"));
            }

            // Perform the rename
            if (isFile)
                File.Move(fullOld, fullNew);
            else
                Directory.Move(fullOld, fullNew);

            sw.Stop();
            Logger.LogInformation("[CAP-FILE-010] Renamed '{Old}' to '{New}'", fullOld, fullNew);
            return Task.FromResult(CapabilityResult.Success(
                new { oldPath = fullOld, newPath = fullNew, type = isFile ? "file" : "directory" }, sw.Elapsed));
        }
        catch (Exception ex)
        {
            sw.Stop();
            Logger.LogError(ex, "[CAP-FILE-010] Failed to rename '{Old}' to '{New}'", fullOld, fullNew);
            return Task.FromResult(CapabilityResult.Failure(CapabilityFailureCause.Unknown, ex.Message, sw.Elapsed));
        }
    }

    public static CapabilityMetadata Metadata => new()
    {
        CapabilityId = CapabilityId.RenameFile,
        Version = SemanticVersion.V1,
        DisplayName = "Rename File",
        Description = "Renames a file or directory. Validates both source and destination paths.",
        CategoryCode = "FILE",
        OwnerModuleIdentity = ModuleIdentity.CapabilityPlatform,
        RiskTier = RiskTier.Low,
        PermissionScope = "FILE.Write(scope:UserProfile)",
        IdempotencyClass = IdempotencyClass.Idempotent,
        DefaultTimeout = TimeSpan.FromSeconds(10),
        MaxTimeout = TimeSpan.FromSeconds(30),
        SupportsCancellation = false,
        CancellationUnsupportedReason = "Single synchronous move operation.",
        SupportsCompensation = true,
        CompensationCapabilityId = CapabilityId.RenameFile,
        FullOfflineSupport = true,
        Visibility = CapabilityVisibility.UserInvocable,
        StabilityLevel = CapabilityStabilityLevel.Stable
    };
}

public sealed record RenameFileArgs
{
    public required string oldPath { get; init; }
    public required string newPath { get; init; }
}
